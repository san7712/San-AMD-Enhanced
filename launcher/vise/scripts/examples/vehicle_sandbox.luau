-- VISE Starter Pack: Vehicle Sandbox & Digital Speedometer
-- Pure-Luau vehicle toolkit featuring smooth Horn/Nitro Boost, Instant Repair & Wash,
-- automatic rollover recovery (Auto-Flip), and a sleek vise.ui.* digital speedometer HUD.
--
-- Controls (active while inside a vehicle):
--   Hold E (Horn) : Smooth Nitro Boost acceleration + nitrous charge
--   F5            : Instant Repair, Clean & Restart Engine
--   G             : Manual Flip vehicle upright onto wheels
--   U             : Toggle Speedometer units (KM/H <-> MPH)
--
-- Cross-script Event Bus contract:
--   Listens to "vise.mods.restore_all" -> disables boost/auto-flip and restores tyre & invincibility defaults

local VK_E = 0x45
local VK_G = 0x47
local VK_U = 0x55
local VK_F5 = 0x74

local ROT_ORDER_ZYX = 2
local ROLLOVER_ANGLE_DEG = 78.0
local AUTO_FLIP_DELAY_SEC = 1.25

-- User settings
local horn_boost_enabled = true
local auto_flip_enabled = true
local bulletproof_tyres = false
local vehicle_invincible = false
local use_mph = false
local show_speedometer = true
local boost_top_speed_mps = 68.0 -- ~245 km/h (~152 mph)
local boost_accel_mps2 = 34.0

-- Live vehicle state (updated inside vise.on_tick, read inside vise.ui.*)
local in_vehicle = false
local speed_mps = 0.0
local est_max_speed_mps = 50.0
local engine_health_pct = 100.0
local nitro_charge = 1.0
local is_boosting = false
local upside_down_timer = 0.0

-- Queued UI actions
local pending_repair = false
local pending_flip = false
local pending_tyres_sync = false
local pending_godmode_sync = false
local pending_restore = false
local key_down: { [number]: boolean } = {}

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function key_pressed(vk: number): boolean
    local down = vise.input.is_key_down(vk)
    local was_down = key_down[vk] == true
    key_down[vk] = down
    return down and not was_down
end

local function get_current_vehicle(): string?
    local ok_p, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok_p or not vise.native.handle_valid(ped) then
        return nil
    end
    local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    if not ok_v or not vise.native.handle_valid(veh) then
        return nil
    end
    local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
    if not ok_ex or not exists then
        return nil
    end
    return veh
end

local function repair_and_wash(veh: string)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FIXED", "h->", veh)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_DIRT_LEVEL", "h,f32->", veh, 0.0)
    -- GTA VI 1.0.2.1 vehicle health natives use normalized [0.0..1.0] (damage = 1.0 - health).
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ENGINE_HEALTH", "h,f32->", veh, 1.0)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_BODY_HEALTH", "h,f32->", veh, 1.0)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ENGINE_ON", "h,b,b,b->", veh, true, true, false)
    vise.log("vehicle_sandbox: vehicle repaired and washed")
end

local function flip_vehicle_upright(veh: string, source: string)
    local ok, flipped = pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ON_GROUND_PROPERLY", "h,b,i32,b->b", veh, true, 0, true)
    upside_down_timer = 0.0
    if ok and flipped then
        vise.log("vehicle_sandbox: flipped upright (" .. source .. ")")
    else
        vise.log("vehicle_sandbox: flip attempted (" .. source .. ")")
    end
end

local function restore_all(reason: string, veh: string?)
    horn_boost_enabled = false
    auto_flip_enabled = false
    bulletproof_tyres = false
    vehicle_invincible = false
    is_boosting = false
    upside_down_timer = 0.0
    pending_repair = false
    pending_flip = false
    pending_tyres_sync = false
    pending_godmode_sync = false

    if vise.native.available() and veh ~= nil then
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_TYRES_CAN_BURST", "h,b->", veh, true)
        pcall(vise.native.call, "ENTITY::SET_ENTITY_INVINCIBLE", "h,b->", veh, false)
    end

    vise.log("vehicle_sandbox: restored vehicle defaults (" .. reason .. ")")
end

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

if not vise.native.available() then
    vise.log("vehicle_sandbox: loaded in offline mode (natives unavailable)")
else
    vise.log("vehicle_sandbox: ready (Hold E Boost | F5 Repair/Wash | G Flip | U KM/H-MPH)")
end

vise.on_tick(function(dt: number)
    if not vise.native.available() then
        if pending_restore then
            pending_restore = false
            restore_all("restore_all", nil)
        end
        return
    end

    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.1)

    if key_pressed(VK_U) then
        use_mph = not use_mph
        vise.log("vehicle_sandbox: unit -> " .. (if use_mph then "MPH" else "KM/H"))
    end

    local veh = get_current_vehicle()
    if pending_restore then
        pending_restore = false
        restore_all("restore_all", veh)
    end

    if not veh then
        in_vehicle = false
        is_boosting = false
        speed_mps = 0.0
        upside_down_timer = 0.0
        nitro_charge = clamp(nitro_charge + 0.35 * step_dt, 0.0, 1.0)
        pending_repair = false
        pending_flip = false
        return
    end

    in_vehicle = true

    -- Instant repair & wash
    if key_pressed(VK_F5) or pending_repair then
        pending_repair = false
        repair_and_wash(veh)
    end

    -- Manual flip
    if key_pressed(VK_G) or pending_flip then
        pending_flip = false
        flip_vehicle_upright(veh, "manual")
    end

    -- Sync durability toggles when changed from menu
    if pending_tyres_sync then
        pending_tyres_sync = false
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_TYRES_CAN_BURST", "h,b->", veh, not bulletproof_tyres)
    end
    if pending_godmode_sync then
        pending_godmode_sync = false
        pcall(vise.native.call, "ENTITY::SET_ENTITY_INVINCIBLE", "h,b->", veh, vehicle_invincible)
    end

    -- Read live telemetry
    local ok_spd, spd = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", veh)
    if ok_spd then
        speed_mps = math.max(0.0, spd)
    end

    local ok_max, max_spd = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_ESTIMATED_MAX_SPEED", "h->f32", veh)
    if ok_max and max_spd > 5.0 then
        est_max_speed_mps = max_spd
    end

    local ok_eh, eh = pcall(vise.native.call, "VEHICLE::GET_VEHICLE_ENGINE_HEALTH", "h->f32", veh)
    if ok_eh then
        -- GTA VI 1.0.2.1 returns normalized [0.0..1.0] (1.0 - relativeDamage), NOT 0..1000.0.
        engine_health_pct = clamp(eh * 100.0, 0.0, 100.0)
    end

    -- Smooth Horn/Nitro Boost while holding E
    local want_boost = horn_boost_enabled and vise.input.is_key_down(VK_E) and nitro_charge > 0.02
    if want_boost then
        is_boosting = true
        nitro_charge = clamp(nitro_charge - 0.22 * step_dt, 0.0, 1.0)
        local target_speed = math.min(boost_top_speed_mps, math.max(speed_mps, 8.0) + boost_accel_mps2 * step_dt)
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FORWARD_SPEED", "h,f32,b->", veh, target_speed, false)
        pcall(vise.native.call, "VEHICLE::_SET_NITROUS_LEVEL", "h,f32->", veh, nitro_charge)
    else
        is_boosting = false
        nitro_charge = clamp(nitro_charge + 0.18 * step_dt, 0.0, 1.0)
    end

    -- Auto-Flip when rolled over and nearly stationary
    if auto_flip_enabled then
        local ok_rot, rx, ry, _rz = pcall(vise.native.call, "ENTITY::GET_ENTITY_ROTATION", "h,i32->v3", veh, ROT_ORDER_ZYX)
        if ok_rot and (math.abs(ry) > ROLLOVER_ANGLE_DEG or math.abs(rx) > ROLLOVER_ANGLE_DEG) and speed_mps < 2.5 then
            upside_down_timer += step_dt
            if upside_down_timer >= AUTO_FLIP_DELAY_SEC then
                flip_vehicle_upright(veh, "auto-flip")
            end
        else
            upside_down_timer = 0.0
        end
    else
        upside_down_timer = 0.0
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.07, 0.22, 0.18, 0.96)
    vise.ui.push_color("border", 0.18, 0.94, 0.68, 0.86)
    vise.ui.push_color("button", 0.10, 0.34, 0.26, 0.92)
    vise.ui.push_color("button_hover", 0.18, 0.80, 0.58, 0.96)

    vise.ui.window("Vehicle Sandbox", function()
        local display_spd = if use_mph then (speed_mps * 2.236936) else (speed_mps * 3.6)
        local unit = if use_mph then "MPH" else "KM/H"
        vise.ui.text(
            string.format(
                "Vehicle: %s  |  %.0f %s  |  Engine %.0f%%",
                if in_vehicle then "DRIVING" else "ON FOOT",
                display_spd,
                unit,
                engine_health_pct
            )
        )
        vise.ui.separator()

        if vise.ui.button("Repair & Wash (F5)") then
            pending_repair = true
        end
        vise.ui.same_line()
        if vise.ui.button("Flip Upright (G)") then
            pending_flip = true
        end

        horn_boost_enabled = vise.ui.checkbox("Horn Nitro Boost (Hold E)", horn_boost_enabled)
        auto_flip_enabled = vise.ui.checkbox("Auto-Flip on Rollover", auto_flip_enabled)

        local next_tyres, tyres_changed = vise.ui.checkbox("Bulletproof Tyres", bulletproof_tyres)
        if tyres_changed then
            bulletproof_tyres = next_tyres
            pending_tyres_sync = true
        end

        local next_god, god_changed = vise.ui.checkbox("Vehicle Invincible", vehicle_invincible)
        if god_changed then
            vehicle_invincible = next_god
            pending_godmode_sync = true
        end

        boost_top_speed_mps = vise.ui.slider_float("Boost Cap (m/s)", boost_top_speed_mps, 35.0, 95.0)
        boost_accel_mps2 = vise.ui.slider_float("Boost Accel", boost_accel_mps2, 15.0, 60.0)
        use_mph = vise.ui.checkbox("Use MPH (U)", use_mph)
        show_speedometer = vise.ui.checkbox("Show Speedometer HUD", show_speedometer)
    end, {
        x = 460,
        y = 352,
        w = 350,
        h = 315,
        bg = { 0.04, 0.10, 0.09, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_speedometer or not in_vehicle then
        return
    end

    local x = 1610
    local y = 930
    local w = 278
    local h = 114

    local display_spd = if use_mph then (speed_mps * 2.236936) else (speed_mps * 3.6)
    local unit = if use_mph then "MPH" else "KM/H"
    local top_ref = math.max(est_max_speed_mps, 40.0)
    local speed_ratio = clamp(speed_mps / top_ref, 0.0, 1.0)

    -- Card frame & accent
    vise.ui.draw_rect(x, y, w, h, 0.04, 0.07, 0.10, 0.86, 10.0)
    if is_boosting then
        vise.ui.draw_rect(x, y, w, 4, 0.20, 0.88, 1.00, 0.98, 2.0)
    else
        vise.ui.draw_rect(x, y, w, 4, 0.18, 0.92, 0.66, 0.92, 2.0)
    end

    -- Speed readout
    vise.ui.draw_text(
        x + 16,
        y + 14,
        string.format("%03.0f %s", display_spd, unit),
        0.96,
        0.99,
        1.00,
        1.0
    )
    vise.ui.draw_text(
        x + 160,
        y + 14,
        string.format("ENG %.0f%%", engine_health_pct),
        if engine_health_pct > 50.0 then 0.35 else 1.00,
        if engine_health_pct > 50.0 then 0.94 else 0.38,
        if engine_health_pct > 50.0 then 0.72 else 0.28,
        1.0
    )

    -- Segmented speed / RPM bar
    local bar_x = x + 16
    local bar_y = y + 44
    local bar_w = w - 32
    local bar_h = 12
    vise.ui.draw_rect(bar_x, bar_y, bar_w, bar_h, 0.12, 0.16, 0.22, 0.90, 4.0)
    if speed_ratio > 0.01 then
        local fill_r = if speed_ratio > 0.82 then 0.98 elseif speed_ratio > 0.55 then 0.98 else 0.18
        local fill_g = if speed_ratio > 0.82 then 0.26 elseif speed_ratio > 0.55 then 0.76 else 0.90
        local fill_b = if speed_ratio > 0.82 then 0.54 elseif speed_ratio > 0.55 then 0.22 else 0.76
        vise.ui.draw_rect(bar_x, bar_y, bar_w * speed_ratio, bar_h, fill_r, fill_g, fill_b, 0.96, 4.0)
    end

    -- Nitro bar
    local n_y = y + 66
    vise.ui.draw_rect(bar_x, n_y, bar_w, 8, 0.10, 0.14, 0.22, 0.90, 3.0)
    if nitro_charge > 0.01 then
        vise.ui.draw_rect(
            bar_x,
            n_y,
            bar_w * nitro_charge,
            8,
            if is_boosting then 0.35 else 0.20,
            if is_boosting then 0.96 else 0.70,
            1.00,
            0.96,
            3.0
        )
    end

    local footer = if upside_down_timer > 0.05
        then string.format("AUTO-FLIP IN %.1fs...", math.max(0.0, AUTO_FLIP_DELAY_SEC - upside_down_timer))
        elseif is_boosting then "NITRO BOOST ACTIVE  |  F5 Fix  |  G Flip"
        else "Hold E Nitro | F5 Repair | G Flip | U Unit"
    vise.ui.draw_text(x + 16, y + 84, footer, 0.72, 0.84, 0.92, 0.95)
end)
