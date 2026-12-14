-- VISE Showcase Mod: Drift & Speed Trap Tracker (GTA VI 1.0.2.1)
-- Showcases:
--   - Shared module loading via `require("math_helpers")` (vec3_dist, vec3_dot,
--     vec3_normalize, clamp, lerp, remap, rad_to_deg, round)
--   - Persistent personal-best records & distance tracking via `vise.storage`
--   - Non-overlapping `vise.input` hotkeys + `vise.events` record broadcasts
--   - Thread-safe `vise.ui.on_hud` + `vise.ui.on_menu` (all native calls inside `vise.on_tick`)
--
-- Controls:
--   F10       : Toggle Speed Trap & Drift HUD
--   Shift+F10 : Toggle primary speed unit (KM/H vs MPH)
--   Ctrl+F10  : Reset personal-best speed & drift records
--   End       : Log full Speed Trap & Drift session summary
--
-- Cross-script Event Bus:
--   Emits "speed_trap:new_record" -> { kind, speed_kmh, speed_mph, drift_score, drift_deg, session_km }

local Math = require("math_helpers")

local MPS_TO_KMH = 3.6
local KMH_TO_MPH = 0.621371
local TELEPORT_IGNORE_M = 120.0
local MIN_DRIFT_SPEED_KMH = 28.0
local MIN_DRIFT_ANGLE_DEG = 14.0
local MAX_DRIFT_ANGLE_DEG = 78.0
local RECORD_LOG_COOLDOWN_S = 2.0

-- ---------------------------------------------------------------------------
-- 1. Persistent personal-best records & preferences (vise.storage)
-- ---------------------------------------------------------------------------
local function load_bool(key: string, fallback: boolean): boolean
    local v = vise.storage.get(key)
    return if type(v) == "boolean" then v else fallback
end

local function load_number(key: string, fallback: number): number
    local v = vise.storage.get(key)
    return if type(v) == "number" then v else fallback
end

local show_hud: boolean = load_bool("show_hud", true)
local prefer_mph: boolean = load_bool("prefer_mph", false)
local best_speed_kmh: number = Math.clamp(load_number("best_speed_kmh", 0.0), 0.0, 2000.0)
local best_drift_deg: number = Math.clamp(load_number("best_drift_deg", 0.0), 0.0, 90.0)
local best_drift_score: number = Math.clamp(load_number("best_drift_score", 0.0), 0.0, 10000000.0)
local total_distance_km: number = math.max(0.0, load_number("total_distance_km", 0.0))

-- ---------------------------------------------------------------------------
-- 2. Live telemetry & drift state (updated on tick, read on render)
-- ---------------------------------------------------------------------------
local in_vehicle = false
local current_speed_kmh = 0.0
local display_speed_kmh = 0.0
local session_top_kmh = 0.0
local session_distance_km = 0.0

local current_slip_deg = 0.0
local drifting_now = false
local active_drift_score = 0.0
local active_drift_peak_deg = 0.0
local last_drift_score = 0.0

local has_prev_pos = false
local prev_x, prev_y, prev_z = 0.0, 0.0, 0.0

local storage_dirty = false
local speed_record_cooldown_s = 0.0
local pending_reset = false
local pending_log_summary = false

local banner_text: string? = nil
local banner_timer_id: number? = nil

local function show_banner(msg: string, duration_ms: number?)
    banner_text = msg
    if banner_timer_id ~= nil then
        vise.timer.cancel(banner_timer_id)
        banner_timer_id = nil
    end
    banner_timer_id = vise.timer.after(duration_ms or 2800, function()
        banner_text = nil
        banner_timer_id = nil
    end)
end

local function persist_records()
    vise.storage.set("best_speed_kmh", Math.round(best_speed_kmh * 100.0) / 100.0)
    vise.storage.set("best_drift_deg", Math.round(best_drift_deg * 10.0) / 10.0)
    vise.storage.set("best_drift_score", Math.round(best_drift_score))
    vise.storage.set("total_distance_km", Math.round(total_distance_km * 1000.0) / 1000.0)
    storage_dirty = false
end

local function log_summary()
    local best_mph = best_speed_kmh * KMH_TO_MPH
    local sess_mph = session_top_kmh * KMH_TO_MPH
    vise.log(string.format(
        "speed_trap: PB %.1f km/h (%.1f mph) | Session Top %.1f km/h (%.1f mph) | Best Drift %.0f pts (%.1f deg) | Session %.2f km | Total %.2f km",
        best_speed_kmh,
        best_mph,
        session_top_kmh,
        sess_mph,
        best_drift_score,
        best_drift_deg,
        session_distance_km,
        total_distance_km
    ))
    show_banner("Logged Speed Trap summary", 2000)
end

local function reset_records()
    best_speed_kmh = 0.0
    best_drift_deg = 0.0
    best_drift_score = 0.0
    session_top_kmh = 0.0
    session_distance_km = 0.0
    total_distance_km = 0.0
    active_drift_score = 0.0
    last_drift_score = 0.0
    persist_records()
    vise.log("speed_trap: personal best speed, drift, and distance records reset")
    show_banner("Speed Trap records reset", 2200)
end

-- Flush dirty records periodically so rapid speed climbs do not thrash storage.
vise.timer.every(4000, function()
    if storage_dirty then
        persist_records()
    end
end)

vise.log(string.format(
    "speed_trap: loaded (PB %.1f km/h / %.1f mph, Best Drift %.0f pts, Total %.2f km)",
    best_speed_kmh,
    best_speed_kmh * KMH_TO_MPH,
    best_drift_score,
    total_distance_km
))

-- ---------------------------------------------------------------------------
-- 3. Main tick loop (all vise.native.* calls live here)
-- ---------------------------------------------------------------------------
vise.on_tick(function(dt: number)
    local safe_dt = Math.clamp(dt, 0.0, 0.25)
    if speed_record_cooldown_s > 0.0 then
        speed_record_cooldown_s = math.max(0.0, speed_record_cooldown_s - safe_dt)
    end

    -- Hotkey handling
    if vise.input.just_pressed("F10") then
        if vise.input.is_down("CTRL") then
            pending_reset = true
        elseif vise.input.is_down("SHIFT") then
            prefer_mph = not prefer_mph
            vise.storage.set("prefer_mph", prefer_mph)
            show_banner(if prefer_mph then "Speed Trap units: MPH" else "Speed Trap units: KM/H", 1800)
        else
            show_hud = not show_hud
            vise.storage.set("show_hud", show_hud)
            show_banner(if show_hud then "Speed Trap HUD ON" else "Speed Trap HUD OFF", 1600)
        end
    end

    if vise.input.just_pressed("END") then
        pending_log_summary = true
    end

    if pending_reset then
        pending_reset = false
        reset_records()
    end
    if pending_log_summary then
        pending_log_summary = false
        log_summary()
    end

    if not vise.native.available() then
        in_vehicle = false
        current_speed_kmh = 0.0
        display_speed_kmh = Math.lerp(display_speed_kmh, 0.0, Math.clamp(safe_dt * 8.0, 0.0, 1.0))
        drifting_now = false
        current_slip_deg = 0.0
        return
    end

    local ok_ped, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok_ped or not vise.native.handle_valid(ped) then
        in_vehicle = false
        has_prev_pos = false
        return
    end

    local ok_veh, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
    local valid_veh = false
    if ok_veh and vise.native.handle_valid(veh) then
        local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
        valid_veh = ok_ex and exists == true
    end

    if not valid_veh then
        in_vehicle = false
        current_speed_kmh = 0.0
        display_speed_kmh = Math.lerp(display_speed_kmh, 0.0, Math.clamp(safe_dt * 8.0, 0.0, 1.0))
        current_slip_deg = 0.0
        drifting_now = false
        active_drift_score = 0.0
        has_prev_pos = false
        return
    end

    in_vehicle = true

    -- 3D distance accumulation via Math.vec3_dist (ignoring teleports > 120 m/tick)
    local ok_pos, px, py, pz = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", veh, true)
    if ok_pos and type(px) == "number" and type(py) == "number" and type(pz) == "number" then
        if has_prev_pos then
            local step_m = Math.vec3_dist(prev_x, prev_y, prev_z, px, py, pz)
            if step_m > 0.05 and step_m < TELEPORT_IGNORE_M then
                local step_km = step_m / 1000.0
                session_distance_km += step_km
                total_distance_km += step_km
                storage_dirty = true
            end
        end
        prev_x, prev_y, prev_z = px, py, pz
        has_prev_pos = true
    end

    -- Speed tracking (km/h & mph) + personal-best record detection
    local ok_spd, speed_mps = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED", "h->f32", veh)
    if ok_spd and type(speed_mps) == "number" then
        current_speed_kmh = math.max(0.0, speed_mps * MPS_TO_KMH)
        display_speed_kmh = Math.lerp(display_speed_kmh, current_speed_kmh, Math.clamp(safe_dt * 12.0, 0.0, 1.0))

        if current_speed_kmh > session_top_kmh then
            session_top_kmh = current_speed_kmh
        end

        if current_speed_kmh > best_speed_kmh + 0.5 then
            best_speed_kmh = current_speed_kmh
            storage_dirty = true

            if speed_record_cooldown_s <= 0.0 and best_speed_kmh >= 20.0 then
                speed_record_cooldown_s = RECORD_LOG_COOLDOWN_S
                local mph = best_speed_kmh * KMH_TO_MPH
                vise.log(string.format(
                    "speed_trap: NEW TOP SPEED RECORD %.1f km/h (%.1f mph)!",
                    best_speed_kmh,
                    mph
                ))
                show_banner(string.format("NEW RECORD: %.1f km/h (%.1f mph)", best_speed_kmh, mph), 3000)
                vise.events.emit("speed_trap:new_record", {
                    kind = "top_speed",
                    speed_kmh = Math.round(best_speed_kmh * 10.0) / 10.0,
                    speed_mph = Math.round(mph * 10.0) / 10.0,
                    drift_score = Math.round(best_drift_score),
                    drift_deg = Math.round(best_drift_deg * 10.0) / 10.0,
                    session_km = Math.round(session_distance_km * 100.0) / 100.0,
                })
            end
        end
    end

    -- Drift slip angle via horizontal dot product of forward vector & velocity
    local ok_air, airborne = pcall(vise.native.call, "ENTITY::IS_ENTITY_IN_AIR", "h->b", veh)
    local on_ground = not (ok_air and airborne == true)

    local ok_fwd, fx, fy = pcall(vise.native.call, "ENTITY::GET_ENTITY_FORWARD_VECTOR", "h->v3", veh)
    local ok_vel, vx, vy = pcall(vise.native.call, "ENTITY::GET_ENTITY_VELOCITY", "h,i32->v3", veh, 0)

    if on_ground and ok_fwd and ok_vel and type(fx) == "number" and type(fy) == "number" and type(vx) == "number" and type(vy) == "number" and current_speed_kmh >= MIN_DRIFT_SPEED_KMH then
        local nfx, nfy, _ = Math.vec3_normalize(fx, fy, 0.0)
        local nvx, nvy, _ = Math.vec3_normalize(vx, vy, 0.0)
        local alignment = Math.clamp(Math.vec3_dot(nfx, nfy, 0.0, nvx, nvy, 0.0), -1.0, 1.0)
        local slip_deg = Math.rad_to_deg(math.acos(alignment))
        current_slip_deg = slip_deg

        if slip_deg >= MIN_DRIFT_ANGLE_DEG and slip_deg <= MAX_DRIFT_ANGLE_DEG then
            drifting_now = true
            local speed_mult = Math.remap(current_speed_kmh, MIN_DRIFT_SPEED_KMH, 160.0, 1.0, 3.0, true)
            active_drift_score += slip_deg * speed_mult * safe_dt * 12.0
            if slip_deg > active_drift_peak_deg then
                active_drift_peak_deg = slip_deg
            end
            if slip_deg > best_drift_deg then
                best_drift_deg = slip_deg
                storage_dirty = true
            end
        else
            if drifting_now and active_drift_score >= 50.0 then
                last_drift_score = Math.round(active_drift_score)
                if last_drift_score > best_drift_score then
                    best_drift_score = last_drift_score
                    storage_dirty = true
                    vise.log(string.format(
                        "speed_trap: NEW DRIFT RECORD %.0f pts (peak %.1f deg)!",
                        best_drift_score,
                        active_drift_peak_deg
                    ))
                    show_banner(string.format("NEW DRIFT PB: %.0f pts (%.0f deg)", best_drift_score, active_drift_peak_deg), 3000)
                    vise.events.emit("speed_trap:new_record", {
                        kind = "drift_combo",
                        speed_kmh = Math.round(best_speed_kmh * 10.0) / 10.0,
                        speed_mph = Math.round(best_speed_kmh * KMH_TO_MPH * 10.0) / 10.0,
                        drift_score = best_drift_score,
                        drift_deg = Math.round(active_drift_peak_deg * 10.0) / 10.0,
                        session_km = Math.round(session_distance_km * 100.0) / 100.0,
                    })
                end
            end
            drifting_now = false
            active_drift_score = 0.0
            active_drift_peak_deg = 0.0
        end
    else
        drifting_now = false
        current_slip_deg = 0.0
        active_drift_score = 0.0
        active_drift_peak_deg = 0.0
    end
end)

-- ---------------------------------------------------------------------------
-- 4. Overlay HUD & menu (render thread: cached state only, zero native calls)
-- ---------------------------------------------------------------------------
local function format_dual_speed(kmh: number): string
    local mph = kmh * KMH_TO_MPH
    if prefer_mph then
        return string.format("%.1f MPH (%.1f KM/H)", mph, kmh)
    end
    return string.format("%.1f KM/H (%.1f MPH)", kmh, mph)
end

vise.ui.on_menu(function()
    vise.ui.window("Drift & Speed Trap Tracker", function()
        vise.ui.text(string.format("Live Speed: %s", format_dual_speed(display_speed_kmh)))
        vise.ui.text(string.format("Personal Best: %s", format_dual_speed(best_speed_kmh)))
        vise.ui.text(string.format("Session Top: %s", format_dual_speed(session_top_kmh)))
        vise.ui.text(string.format("Distance: %.2f km session | %.2f km total", session_distance_km, total_distance_km))
        vise.ui.text(string.format(
            "Drift: %.1f deg | Best Combo: %.0f pts (Peak %.1f deg)",
            current_slip_deg,
            best_drift_score,
            best_drift_deg
        ))

        vise.ui.separator()
        local next_hud, hud_changed = vise.ui.checkbox("Show Speed Trap HUD (F10)", show_hud)
        if hud_changed then
            show_hud = next_hud
            vise.storage.set("show_hud", show_hud)
        end
        local next_mph, mph_changed = vise.ui.checkbox("Primary Unit: MPH (Shift+F10)", prefer_mph)
        if mph_changed then
            prefer_mph = next_mph
            vise.storage.set("prefer_mph", prefer_mph)
        end

        if vise.ui.button("Log Summary (End)") then
            pending_log_summary = true
        end
        vise.ui.same_line()
        if vise.ui.button("Reset Records (Ctrl+F10)") then
            pending_reset = true
        end
    end, { x = 440, y = 56, w = 380, h = 250 })
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 204, 332, 108
    vise.ui.draw_rect(x, y, w, h, 0.05, 0.07, 0.12, 0.85, 8.0)

    local accent_r, accent_g, accent_b = 0.98, 0.62, 0.18
    if drifting_now then
        accent_r, accent_g, accent_b = 0.96, 0.28, 0.56
    end
    vise.ui.draw_rect(x, y, 4, h, accent_r, accent_g, accent_b, 0.95, 2.0)

    local title = if drifting_now
        then string.format("SPEED TRAP  |  DRIFT %.0f deg (+%.0f)", current_slip_deg, active_drift_score)
        elseif in_vehicle then "SPEED TRAP  |  LIVE"
        else "SPEED TRAP  |  ON FOOT"
    vise.ui.draw_text(x + 14, y + 10, title, accent_r, accent_g, accent_b, 1.0)

    vise.ui.draw_text(x + 14, y + 30, format_dual_speed(display_speed_kmh), 0.96, 0.98, 1.0, 1.0)
    vise.ui.draw_text(
        x + 14,
        y + 50,
        string.format("PB %.1f km/h (%.1f mph)  |  %.2f km", best_speed_kmh, best_speed_kmh * KMH_TO_MPH, session_distance_km),
        0.82,
        0.88,
        0.95,
        1.0
    )

    -- Speed gauge bar (0 -> 260 km/h)
    local fill = Math.remap(display_speed_kmh, 0.0, 260.0, 0.0, w - 28, true)
    vise.ui.draw_rect(x + 14, y + 72, w - 28, 6, 0.18, 0.22, 0.30, 0.90, 3.0)
    if fill > 1.0 then
        vise.ui.draw_rect(x + 14, y + 72, fill, 6, accent_r, accent_g, accent_b, 0.95, 3.0)
    end

    local footer = if banner_text ~= nil
        then banner_text
        else string.format("DRIFT PB %.0f pts (%.0f deg)  |  Last %.0f", best_drift_score, best_drift_deg, last_drift_score)
    vise.ui.draw_text(x + 14, y + 84, footer, 0.95, 0.80, 0.45, 1.0)
end)
