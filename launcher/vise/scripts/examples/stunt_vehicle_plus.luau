-- VISE Showcase Mod: Stunt Vehicle Plus
-- Fun GTA VI 1.0.2.1 vehicle stunt & drift pack featuring Rocket Boost (forward velocity
-- impulse via GET_ENTITY_FORWARD_VECTOR + GET_ENTITY_SPEED_VECTOR + SET_ENTITY_VELOCITY),
-- Car Jump (vertical impulse), Instant Flip & Full 6-Tyre Repair, and Emergency Siren +
-- Fullbeam Lightshow toggle, all persisted via vise.storage and wired into vise.events.
--
-- Controls (active while inside a vehicle):
--   Hold X : Rocket Boost (adds forward velocity along vehicle heading + nitrous charge)
--   B      : Car Jump (vertical hydraulic impulse)
--   V      : Instant Flip upright & Full Repair (chassis + all 6 tyres + wash)
--   H      : Toggle Emergency Siren / Fullbeam / Hazard Strobe Lightshow
--   O      : Toggle Stunt Vehicle HUD
--
-- Cross-script Event Bus contract:
--   Emits      "stunt_vehicle_plus:action" -> { kind, detail, speed_kmh }
--   Emits      "vise.telemetry.event"      -> { source, kind, detail, x, y, z }
--   Listens to "stunt_vehicle_plus:repair" -> queues an instant flip & repair on next tick
--   Listens to "vise.mods.restore_all"     -> disables lightshow and restores tyre defaults
--
-- GTA VI 1.0.2.1 notes:
--   * Uses PLAYER::GET_PLAYER_PED(0) (0x2DFE46C8D8A0DAA1) and ENTITY::GET_ENTITY_COORDS(ent, true).
--   * VEHICLE::SET_VEHICLE_INDICATOR_LIGHTS takes (Vehicle, is_left: bool, on: bool).

local TYRE_COUNT = 6
local JUMP_COOLDOWN_S = 0.85
local STROBE_PERIOD_S = 0.22

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    if type(v) == "boolean" then
        return v
    end
    return fallback
end

local function load_number(key: string, fallback: number, lo: number, hi: number): number
    local v = vise.storage.get(key)
    if type(v) == "number" then
        return clamp(v, lo, hi)
    end
    return fallback
end

-- Persistent configuration
local boost_accel_mps2 = load_number("boost_accel_mps2", 42.0, 15.0, 90.0)
local boost_max_mps = load_number("boost_max_mps", 75.0, 35.0, 120.0)
local jump_impulse_mps = load_number("jump_impulse_mps", 11.5, 4.0, 26.0)
local require_wheels_for_jump = load_bool("require_wheels_for_jump", false)
local bulletproof_tyres = load_bool("bulletproof_tyres", true)
local show_hud = load_bool("show_hud", true)

-- Persistent lifetime counters
local total_jumps = math.floor(load_number("total_jumps", 0, 0, 10000000))
local total_repairs = math.floor(load_number("total_repairs", 0, 0, 10000000))
local total_boost_pulses = math.floor(load_number("total_boost_pulses", 0, 0, 10000000))

-- Live state (written in vise.on_tick, read in vise.ui.*)
local in_vehicle = false
local speed_mps = 0.0
local boost_charge = 1.0
local is_boosting = false
local was_boosting = false
local lightshow_on = false
local strobe_timer_s = 0.0
local strobe_phase = false
local jump_cooldown_s = 0.0
local last_lightshow_veh: string? = nil
local last_action = "Ready"

-- Queued UI/event flags
local pending_jump = false
local pending_repair = false
local pending_boost_burst = false
local pending_lightshow_toggle = false
local pending_tyres_sync = false
local pending_save = false
local pending_restore = false

local function save_config()
    vise.storage.set("boost_accel_mps2", boost_accel_mps2)
    vise.storage.set("boost_max_mps", boost_max_mps)
    vise.storage.set("jump_impulse_mps", jump_impulse_mps)
    vise.storage.set("require_wheels_for_jump", require_wheels_for_jump)
    vise.storage.set("bulletproof_tyres", bulletproof_tyres)
    vise.storage.set("show_hud", show_hud)
    vise.storage.set("total_jumps", total_jumps)
    vise.storage.set("total_repairs", total_repairs)
    vise.storage.set("total_boost_pulses", total_boost_pulses)
end

local function emit_action(kind: string, detail: string, veh: string?)
    local x, y, z = 0.0, 0.0, 0.0
    if veh ~= nil then
        local ok_c, cx, cy, cz = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", veh, true)
        if ok_c then
            x, y, z = cx, cy, cz
        end
    end
    vise.events.emit("stunt_vehicle_plus:action", {
        kind = kind,
        detail = detail,
        speed_kmh = math.floor(speed_mps * 3.6 + 0.5),
    })
    vise.events.emit("vise.telemetry.event", {
        source = "stunt_vehicle_plus",
        kind = kind,
        detail = detail,
        x = x,
        y = y,
        z = z,
    })
end

local function get_current_vehicle(): string?
    local ok_p, ped = pcall(vise.native.call, "PLAYER::GET_PLAYER_PED", "i32->h", 0)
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

local function apply_rocket_boost(veh: string, delta_speed: number): boolean
    local ok_f, fx, fy, fz = pcall(vise.native.call, "ENTITY::GET_ENTITY_FORWARD_VECTOR", "h->v3", veh)
    local ok_v, vx, vy, vz = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED_VECTOR", "h,b->v3", veh, false)
    if not ok_f or not ok_v then
        return false
    end

    local flen = math.sqrt(fx * fx + fy * fy + fz * fz)
    if flen < 0.001 then
        return false
    end
    local nx, ny, nz = fx / flen, fy / flen, fz / flen

    local nvx = vx + nx * delta_speed
    local nvy = vy + ny * delta_speed
    local nvz = vz + nz * delta_speed

    local new_speed = math.sqrt(nvx * nvx + nvy * nvy + nvz * nvz)
    if new_speed > boost_max_mps and new_speed > 0.001 then
        local scale = boost_max_mps / new_speed
        nvx *= scale
        nvy *= scale
        nvz *= scale
    end

    local ok_set = pcall(vise.native.call, "ENTITY::SET_ENTITY_VELOCITY", "h,v3->", veh, nvx, nvy, nvz)
    if ok_set then
        pcall(vise.native.call, "VEHICLE::_SET_NITROUS_LEVEL", "h,f32->", veh, boost_charge)
    end
    return ok_set
end

local function perform_car_jump(veh: string)
    if require_wheels_for_jump then
        local ok_w, on_wheels = pcall(vise.native.call, "VEHICLE::IS_VEHICLE_ON_ALL_WHEELS", "h->b", veh)
        if ok_w and not on_wheels then
            last_action = "Need all wheels on ground"
            return
        end
    end

    local ok_v, vx, vy, vz = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED_VECTOR", "h,b->v3", veh, false)
    local cur_vx = if ok_v then vx else 0.0
    local cur_vy = if ok_v then vy else 0.0
    local cur_vz = if ok_v then vz else 0.0

    local ok_set = pcall(
        vise.native.call,
        "ENTITY::SET_ENTITY_VELOCITY",
        "h,v3->",
        veh,
        cur_vx,
        cur_vy,
        math.max(cur_vz + jump_impulse_mps, jump_impulse_mps)
    )
    if ok_set then
        jump_cooldown_s = JUMP_COOLDOWN_S
        total_jumps += 1
        last_action = string.format("Car Jump +%.1f m/s", jump_impulse_mps)
        vise.storage.set("total_jumps", total_jumps)
        emit_action("car_jump", last_action, veh)
        vise.log("stunt_vehicle_plus: " .. last_action)
    end
end

local function perform_flip_and_repair(veh: string)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FIXED", "h->", veh)
    for tyre = 0, TYRE_COUNT - 1 do
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_TYRE_FIXED", "h,i32->", veh, tyre)
    end
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_TYRES_CAN_BURST", "h,b->", veh, not bulletproof_tyres)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_DIRT_LEVEL", "h,f32->", veh, 0.0)
    pcall(vise.native.call, "VEHICLE::_SET_INTERIOR_DIRT_LEVEL", "h,f32->", veh, 0.0)
    pcall(vise.native.call, "VEHICLE::_RESET_ALL_VEHICLE_DIRT", "h->", veh)
    -- GTA VI 1.0.2.1 vehicle engine/body/tank health uses normalized [0.0..1.0] (NOT 0..1000.0).
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ENGINE_HEALTH", "h,f32->", veh, 1.0)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ENGINE_ON", "h,b,b,b->", veh, true, true, false)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_ON_GROUND_PROPERLY", "h,b,i32,b->b", veh, true, 0, true)

    total_repairs += 1
    boost_charge = 1.0
    last_action = "Flipped & 6-Tyre Repaired"
    vise.storage.set("total_repairs", total_repairs)
    emit_action("repair_flip", last_action, veh)
    vise.log("stunt_vehicle_plus: vehicle flipped and repaired (chassis + 6 tyres)")
end

local function disable_lightshow_on(veh: string?)
    if veh == nil then
        return
    end
    local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
    if not ok_ex or not exists then
        return
    end
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_SIREN", "h,b->", veh, false)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FULLBEAM", "h,b->", veh, false)
    pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_ALL_LIGHTS_ON", "h,b->", veh, false)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_INDICATOR_LIGHTS", "h,b,b->", veh, true, false)
    pcall(vise.native.call, "VEHICLE::SET_VEHICLE_INDICATOR_LIGHTS", "h,b,b->", veh, false, false)
end

local function restore_all(reason: string, veh: string?)
    lightshow_on = false
    strobe_timer_s = 0.0
    strobe_phase = false
    is_boosting = false
    was_boosting = false
    bulletproof_tyres = false
    pending_jump = false
    pending_repair = false
    pending_boost_burst = false
    pending_lightshow_toggle = false
    pending_tyres_sync = false

    if vise.native.available() then
        disable_lightshow_on(last_lightshow_veh)
        if veh ~= nil and veh ~= last_lightshow_veh then
            disable_lightshow_on(veh)
        end
        if veh ~= nil then
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_TYRES_CAN_BURST", "h,b->", veh, true)
        end
    end

    last_lightshow_veh = nil
    last_action = "Restored"
    save_config()
    emit_action("restore", last_action, veh)
    vise.log("stunt_vehicle_plus: restored vehicle lights & defaults (" .. reason .. ")")
end

vise.events.on("stunt_vehicle_plus:repair", function()
    pending_repair = true
end)

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

if not vise.native.available() then
    last_action = "Offline"
    vise.log(
        string.format(
            "stunt_vehicle_plus: offline mode (jumps=%d repairs=%d boosts=%d)",
            total_jumps,
            total_repairs,
            total_boost_pulses
        )
    )
else
    vise.log("stunt_vehicle_plus: ready (Hold X Boost | B Jump | V Flip+Repair | H Lightshow | O HUD)")
end

vise.on_tick(function(dt: number)
    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.1)

    if jump_cooldown_s > 0.0 then
        jump_cooldown_s = math.max(0.0, jump_cooldown_s - step_dt)
    end

    if pending_save then
        pending_save = false
        save_config()
    end

    if vise.input.just_pressed("O") then
        show_hud = not show_hud
        vise.storage.set("show_hud", show_hud)
    end

    if not vise.native.available() then
        if pending_restore then
            pending_restore = false
            restore_all("restore_all", nil)
        end
        pending_jump = false
        pending_repair = false
        pending_boost_burst = false
        pending_lightshow_toggle = false
        pending_tyres_sync = false
        return
    end

    local veh = get_current_vehicle()
    if pending_restore then
        pending_restore = false
        restore_all("restore_all", veh)
    end
    if not veh then
        in_vehicle = false
        is_boosting = false
        was_boosting = false
        speed_mps = 0.0
        boost_charge = clamp(boost_charge + 0.30 * step_dt, 0.0, 1.0)
        pending_jump = false
        pending_repair = false
        pending_boost_burst = false
        pending_lightshow_toggle = false
        return
    end

    in_vehicle = true

    local ok_spd, spd = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", veh)
    if ok_spd then
        speed_mps = math.max(0.0, spd)
    end

    if pending_tyres_sync then
        pending_tyres_sync = false
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_TYRES_CAN_BURST", "h,b->", veh, not bulletproof_tyres)
    end

    -- Instant Flip & Full 6-Tyre Repair (V or UI button)
    if vise.input.just_pressed("V") or pending_repair then
        pending_repair = false
        perform_flip_and_repair(veh)
    end

    -- Car Jump (B or UI button)
    if (vise.input.just_pressed("B") or pending_jump) and jump_cooldown_s <= 0.0 then
        pending_jump = false
        perform_car_jump(veh)
    else
        pending_jump = false
    end

    -- Rocket Boost (Hold X or UI Boost Burst button)
    if pending_boost_burst then
        pending_boost_burst = false
        if apply_rocket_boost(veh, boost_accel_mps2 * 0.35) then
            total_boost_pulses += 1
            last_action = "Rocket Burst!"
            vise.storage.set("total_boost_pulses", total_boost_pulses)
            emit_action("rocket_boost", last_action, veh)
        end
    end

    local hold_boost = vise.input.is_down("X") and boost_charge > 0.02
    if hold_boost then
        is_boosting = true
        boost_charge = clamp(boost_charge - 0.25 * step_dt, 0.0, 1.0)
        apply_rocket_boost(veh, boost_accel_mps2 * step_dt)
        if not was_boosting then
            total_boost_pulses += 1
            last_action = "Rocket Boost!"
            vise.storage.set("total_boost_pulses", total_boost_pulses)
            emit_action("rocket_boost", last_action, veh)
        end
    else
        is_boosting = false
        boost_charge = clamp(boost_charge + 0.20 * step_dt, 0.0, 1.0)
    end
    was_boosting = is_boosting

    -- Emergency Siren & Fullbeam Lightshow Toggle (H or UI button)
    if vise.input.just_pressed("H") or pending_lightshow_toggle then
        pending_lightshow_toggle = false
        lightshow_on = not lightshow_on
        strobe_timer_s = 0.0
        if lightshow_on then
            last_lightshow_veh = veh
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_SIREN", "h,b->", veh, true)
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FULLBEAM", "h,b->", veh, true)
            -- Clear hazards so alternating left/right indicators can strobe cleanly.
            pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_ALL_LIGHTS_ON", "h,b->", veh, false)
            last_action = "Lightshow ON"
        else
            disable_lightshow_on(veh)
            if last_lightshow_veh ~= nil and last_lightshow_veh ~= veh then
                disable_lightshow_on(last_lightshow_veh)
            end
            last_lightshow_veh = nil
            last_action = "Lightshow OFF"
        end
        emit_action("lightshow", last_action, veh)
        vise.log("stunt_vehicle_plus: " .. last_action)
    end

    if lightshow_on then
        if last_lightshow_veh ~= nil and last_lightshow_veh ~= veh then
            disable_lightshow_on(last_lightshow_veh)
            last_lightshow_veh = veh
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_SIREN", "h,b->", veh, true)
            -- Clear hazards so alternating left/right indicators can strobe cleanly.
            pcall(vise.native.call, "VEHICLE::_SET_VEHICLE_ALL_LIGHTS_ON", "h,b->", veh, false)
        end
        strobe_timer_s += step_dt
        if strobe_timer_s >= STROBE_PERIOD_S then
            strobe_timer_s = 0.0
            strobe_phase = not strobe_phase
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_FULLBEAM", "h,b->", veh, strobe_phase)
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_INDICATOR_LIGHTS", "h,b,b->", veh, true, strobe_phase)
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_INDICATOR_LIGHTS", "h,b,b->", veh, false, not strobe_phase)
        end
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.06, 0.24, 0.16, 0.96)
    vise.ui.push_color("border", 0.22, 0.96, 0.64, 0.90)
    vise.ui.push_color("button", 0.10, 0.36, 0.24, 0.92)
    vise.ui.push_color("button_hover", 0.20, 0.80, 0.56, 0.96)

    vise.ui.window("Stunt Vehicle Plus", function()
        vise.ui.text(
            string.format(
                "State: %s | %.0f km/h | %s",
                if in_vehicle then "IN VEHICLE" else "ON FOOT",
                speed_mps * 3.6,
                last_action
            )
        )
        vise.ui.text(
            string.format("Lifetime: %d jumps | %d repairs | %d boosts", total_jumps, total_repairs, total_boost_pulses)
        )
        vise.ui.separator()

        if vise.ui.button("Rocket Burst (Hold X)") then
            pending_boost_burst = true
        end
        vise.ui.same_line()
        if vise.ui.button("Car Jump (B)") then
            pending_jump = true
        end

        if vise.ui.button("Flip & 6-Tyre Repair (V)") then
            pending_repair = true
        end
        vise.ui.same_line()
        if vise.ui.button(if lightshow_on then "Stop Lightshow (H)" else "Start Lightshow (H)") then
            pending_lightshow_toggle = true
        end

        vise.ui.separator()
        local next_acc, ch_acc = vise.ui.slider_float("Boost Accel (m/s^2)", boost_accel_mps2, 15.0, 90.0)
        if ch_acc then
            boost_accel_mps2 = next_acc
            pending_save = true
        end

        local next_cap, ch_cap = vise.ui.slider_float("Boost Speed Cap (m/s)", boost_max_mps, 35.0, 120.0)
        if ch_cap then
            boost_max_mps = next_cap
            pending_save = true
        end

        local next_jmp, ch_jmp = vise.ui.slider_float("Jump Impulse (m/s)", jump_impulse_mps, 4.0, 26.0)
        if ch_jmp then
            jump_impulse_mps = next_jmp
            pending_save = true
        end

        local next_bp, ch_bp = vise.ui.checkbox("Bulletproof Tyres on Repair", bulletproof_tyres)
        if ch_bp then
            bulletproof_tyres = next_bp
            pending_tyres_sync = true
            pending_save = true
        end

        local next_wh, ch_wh = vise.ui.checkbox("Require All Wheels to Jump", require_wheels_for_jump)
        if ch_wh then
            require_wheels_for_jump = next_wh
            pending_save = true
        end

        local next_hud, ch_hud = vise.ui.checkbox("Show Stunt HUD (O)", show_hud)
        if ch_hud then
            show_hud = next_hud
            pending_save = true
        end
    end, {
        x = 416,
        y = 48,
        w = 345,
        auto_resize = true,
        bg = { 0.04, 0.10, 0.08, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud or not in_vehicle then
        return
    end

    local x, y, w, h = 1580, 820, 306, 94
    vise.ui.draw_rect(x, y, w, h, 0.04, 0.08, 0.07, 0.86, 8.0)
    local top_r = if lightshow_on and strobe_phase then 1.0 elseif is_boosting then 0.22 else 0.20
    local top_g = if lightshow_on and strobe_phase then 0.28 elseif is_boosting then 0.92 else 0.88
    local top_b = if lightshow_on and strobe_phase then 0.34 elseif is_boosting then 1.00 else 0.58
    vise.ui.draw_rect(x, y, w, 4, top_r, top_g, top_b, 0.96, 2.0)

    vise.ui.draw_text(
        x + 12,
        y + 12,
        string.format("STUNT+  |  %03.0f KM/H  |  %s", speed_mps * 3.6, if lightshow_on then "SIREN ON" else "CRUISE"),
        0.94,
        0.99,
        0.96,
        1.0
    )

    -- Boost charge gauge
    local bx, by, bw, bh = x + 12, y + 36, w - 24, 10
    vise.ui.draw_rect(bx, by, bw, bh, 0.10, 0.16, 0.16, 0.92, 4.0)
    if boost_charge > 0.01 then
        vise.ui.draw_rect(
            bx,
            by,
            bw * boost_charge,
            bh,
            if is_boosting then 0.30 else 0.20,
            if is_boosting then 0.96 else 0.84,
            if is_boosting then 1.00 else 0.62,
            0.96,
            4.0
        )
    end

    vise.ui.draw_text(x + 12, y + 54, last_action, 0.72, 0.96, 0.84, 0.96)
    vise.ui.draw_text(x + 12, y + 72, "Hold X Boost | B Jump | V Flip+Fix | H Siren", 0.74, 0.84, 0.80, 0.92)
end)
