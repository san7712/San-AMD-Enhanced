-- VISE Showcase Mod: Physics & Gravity Sandbox
-- Spawns localized GTA VI 1.0.2.1 gravity well vortexes ahead of camera aim via
-- PED::CREATE_GRAVITY_WELL (0xCF8DF71A16CBEA4C), paired with toggleable Zero-Gravity
-- on player/vehicle and Slow-Mo Bullet Time (MISC::SET_TIME_SCALE), with full clean
-- restore on disable/reset/unload.
--
-- Controls:
--   Y           : Spawn Gravity Well ahead of gameplay camera aim
--   I           : Toggle Zero-Gravity ON / OFF (player ped + current vehicle; hold Space to float up)
--   P           : Toggle Slow-Mo Bullet Time (1.00x <-> configured scale)
--   ; (SEMICOLON): Clean Restore All (delete active wells, restore gravity, reset time scale to 1.0x)
--
-- Cross-script Event Bus contract:
--   Emits      "gravity_sandbox:well_spawned" -> { well_id, x, y, z, radius, strength, duration }
--   Emits      "gravity_sandbox:state"        -> { zero_gravity, bullet_time, time_scale, active_wells }
--   Emits      "vise.telemetry.event"         -> { source, kind, detail, x, y, z }
--   Listens to "gravity_sandbox:spawn_well"   -> spawns a well ahead of camera aim on next tick
--   Listens to "gravity_sandbox:restore"      -> cleans up wells, gravity, and time scale
--   Listens to "vise.mods.restore_all"        -> cleans up wells, gravity, and time scale
--
-- GTA VI 1.0.2.1 CRITICAL NOTE:
--   CAMERA::GET_GAMEPLAY_CAM_ROT(2) (0xA7D6A859FDAD2D4A) returns Euler angles in RADIANS!
--   Use rx, rz directly with math.sin / math.cos; NEVER multiply by math.pi / 180 or math.rad().

local ROT_ORDER_ZYX = 2
local MAX_TRACKED_WELLS = 6

type WellPreset = {
    name: string,
    distance: number,
    radius: number,
    strength: number,
    duration: number,
}

local PRESETS: { WellPreset } = {
    {
        name = "Singularity Pull",
        distance = 14.0,
        radius = 28.0,
        strength = 65.0,
        duration = 5.0,
    },
    {
        name = "Mega Vortex",
        distance = 22.0,
        radius = 48.0,
        strength = 95.0,
        duration = 8.0,
    },
    {
        name = "Quick Pulse",
        distance = 10.0,
        radius = 18.0,
        strength = 120.0,
        duration = 2.5,
    },
}

type TrackedWell = {
    id: number,
    remaining_s: number,
}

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
local preset_index = math.floor(load_number("preset_index", 1, 1, #PRESETS))
local well_distance = load_number("well_distance", PRESETS[preset_index].distance, 5.0, 45.0)
local well_radius = load_number("well_radius", PRESETS[preset_index].radius, 8.0, 75.0)
local well_strength = load_number("well_strength", PRESETS[preset_index].strength, 15.0, 160.0)
local well_duration = load_number("well_duration", PRESETS[preset_index].duration, 1.5, 15.0)
local bullet_time_scale = load_number("bullet_time_scale", 0.35, 0.15, 0.85)
local affect_vehicles = load_bool("affect_vehicles", true)
local show_hud = load_bool("show_hud", true)
local total_wells_spawned = math.floor(load_number("total_wells_spawned", 0, 0, 10000000))
local override_dirty = load_bool("override_dirty", false)

-- Live physics state
local zero_gravity = false
local bullet_time = false
local current_time_scale = 1.0
local tracked_wells: { TrackedWell } = {}
local zero_grav_ped: string? = nil
local zero_grav_veh: string? = nil
local well_cooldown_s = 0.0
local status_text = "Ready (Y Well | I Zero-G | P Bullet-Time | ; Restore)"

-- Queued UI / event actions
local pending_spawn_well = false
local pending_toggle_zero_g = false
local pending_toggle_bullet_time = false
local pending_restore = false
local pending_save = false

local function save_config()
    vise.storage.set("preset_index", preset_index)
    vise.storage.set("well_distance", well_distance)
    vise.storage.set("well_radius", well_radius)
    vise.storage.set("well_strength", well_strength)
    vise.storage.set("well_duration", well_duration)
    vise.storage.set("bullet_time_scale", bullet_time_scale)
    vise.storage.set("affect_vehicles", affect_vehicles)
    vise.storage.set("show_hud", show_hud)
    vise.storage.set("total_wells_spawned", total_wells_spawned)
    vise.storage.set("override_dirty", override_dirty)
end

local function emit_state(kind: string, detail: string, x: number?, y: number?, z: number?)
    vise.events.emit("gravity_sandbox:state", {
        zero_gravity = zero_gravity,
        bullet_time = bullet_time,
        time_scale = current_time_scale,
        active_wells = #tracked_wells,
    })
    vise.events.emit("vise.telemetry.event", {
        source = "gravity_sandbox",
        kind = kind,
        detail = detail,
        x = x or 0.0,
        y = y or 0.0,
        z = z or 0.0,
    })
end

local function apply_preset(idx: number)
    local wrapped = ((math.floor(idx) - 1) % #PRESETS) + 1
    preset_index = wrapped
    local p = PRESETS[preset_index]
    well_distance = p.distance
    well_radius = p.radius
    well_strength = p.strength
    well_duration = p.duration
    status_text = "Preset: " .. p.name
    save_config()
    vise.log("gravity_sandbox: preset -> " .. p.name)
end

local function get_player_ped(): string?
    local ok, ped = pcall(vise.native.call, "PLAYER::GET_PLAYER_PED", "i32->h", 0)
    if not ok or not vise.native.handle_valid(ped) then
        return nil
    end
    return ped
end

local function get_current_vehicle(ped: string): string?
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

-- GTA VI 1.0.2.1 CAMERA::GET_GAMEPLAY_CAM_ROT(2) returns Euler angles in RADIANS.
local function get_aim_origin_and_forward(ped: string): (number, number, number, number, number, number)
    local ox, oy, oz = 0.0, 0.0, 0.0
    local ok_cam_c, cx, cy, cz = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_COORD", "->v3")
    if ok_cam_c then
        ox, oy, oz = cx, cy, cz
    else
        local ok_p, px, py, pz = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
        if ok_p then
            ox, oy, oz = px, py, pz + 1.2
        end
    end

    local ok_rot, rx, _ry, rz = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_ROT", "i32->v3", ROT_ORDER_ZYX)
    if ok_rot then
        local cos_x = math.cos(rx)
        local fx = -math.sin(rz) * cos_x
        local fy = math.cos(rz) * cos_x
        local fz = math.sin(rx)
        return ox, oy, oz, fx, fy, fz
    end

    local ok_fwd, fx, fy, fz = pcall(vise.native.call, "ENTITY::GET_ENTITY_FORWARD_VECTOR", "h->v3", ped)
    if ok_fwd then
        return ox, oy, oz, fx, fy, fz
    end
    return ox, oy, oz, 0.0, 1.0, 0.0
end

local function restore_ped_gravity(ped: string?)
    if ped == nil then
        return
    end
    local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", ped)
    if ok_ex and exists then
        pcall(vise.native.call, "ENTITY::SET_ENTITY_HAS_GRAVITY", "h,b->", ped, true)
    end
end

local function restore_vehicle_gravity(veh: string?)
    if veh == nil then
        return
    end
    local ok_ex, exists = pcall(vise.native.call, "ENTITY::DOES_ENTITY_EXIST", "h->b", veh)
    if ok_ex and exists then
        pcall(vise.native.call, "VEHICLE::SET_VEHICLE_GRAVITY", "h,b->", veh, true)
    end
end

local function delete_all_wells()
    for i = #tracked_wells, 1, -1 do
        local well = tracked_wells[i]
        if well.id >= 0 then
            pcall(vise.native.call, "PED::_DELETE_GRAVITY_WELL", "i32,i32->", 0, well.id)
        end
        table.remove(tracked_wells, i)
    end
end

local function restore_all(reason: string)
    zero_gravity = false
    bullet_time = false
    current_time_scale = 1.0
    override_dirty = false

    if vise.native.available() then
        delete_all_wells()
        restore_ped_gravity(zero_grav_ped)
        restore_vehicle_gravity(zero_grav_veh)

        local ped = get_player_ped()
        if ped ~= nil then
            if ped ~= zero_grav_ped then
                pcall(vise.native.call, "ENTITY::SET_ENTITY_HAS_GRAVITY", "h,b->", ped, true)
            end
            local veh = get_current_vehicle(ped)
            if veh ~= nil and veh ~= zero_grav_veh then
                pcall(vise.native.call, "VEHICLE::SET_VEHICLE_GRAVITY", "h,b->", veh, true)
            end
        end

        pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", 1.0)
    end

    zero_grav_ped = nil
    zero_grav_veh = nil
    save_config()
    status_text = "Restored (" .. reason .. ")"
    emit_state("restore", status_text)
    vise.log("gravity_sandbox: restored gravity, wells, and 1.0x time (" .. reason .. ")")
end

local function spawn_gravity_well(ped: string)
    local ox, oy, oz, fx, fy, fz = get_aim_origin_and_forward(ped)
    local wx = ox + fx * well_distance
    local wy = oy + fy * well_distance
    local wz = oz + fz * well_distance + 1.0

    -- Trim oldest tracked well if at cap.
    while #tracked_wells >= MAX_TRACKED_WELLS do
        local oldest = table.remove(tracked_wells, 1)
        if oldest ~= nil and oldest.id >= 0 then
            pcall(vise.native.call, "PED::_DELETE_GRAVITY_WELL", "i32,i32->", 0, oldest.id)
        end
    end

    -- GTA VI 1.0.2.1 PED::CREATE_GRAVITY_WELL (0xCF8DF71A16CBEA4C):
    --   (typeIdx, ownerPed, x, y, z, radius, strength, duration, affectVehicles) -> wellId
    local ok, well_id = pcall(
        vise.native.call,
        "PED::CREATE_GRAVITY_WELL",
        "i32,h,f32,f32,f32,f32,f32,f32,b->i32",
        0,
        ped,
        wx,
        wy,
        wz,
        well_radius,
        well_strength,
        well_duration,
        affect_vehicles
    )
    if ok then
        local id_num = if type(well_id) == "number" then well_id else -1
        table.insert(tracked_wells, {
            id = id_num,
            remaining_s = well_duration,
        })
        well_cooldown_s = 0.35
        total_wells_spawned += 1
        override_dirty = true
        vise.storage.set("total_wells_spawned", total_wells_spawned)
        vise.storage.set("override_dirty", true)

        status_text = string.format("Gravity Well @ %.0fm (r=%.0fm)", well_distance, well_radius)
        vise.events.emit("gravity_sandbox:well_spawned", {
            well_id = id_num,
            x = wx,
            y = wy,
            z = wz,
            radius = well_radius,
            strength = well_strength,
            duration = well_duration,
        })
        emit_state("well_spawned", status_text, wx, wy, wz)
        vise.log(string.format("gravity_sandbox: spawned gravity well id=%d at (%.1f, %.1f, %.1f)", id_num, wx, wy, wz))
    else
        status_text = "Gravity well failed"
    end
end

-- Hook optional host unload callback if provided by future VISE ABI revisions.
local unload_register = (vise :: any).on_unload
if type(unload_register) == "function" then
    pcall(unload_register, function()
        restore_all("unload")
    end)
end

vise.events.on("gravity_sandbox:spawn_well", function()
    pending_spawn_well = true
end)

vise.events.on("gravity_sandbox:restore", function()
    pending_restore = true
end)

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

if not vise.native.available() then
    status_text = "Offline"
    vise.log(
        string.format(
            "gravity_sandbox: offline mode (preset=%s total_wells=%d)",
            PRESETS[preset_index].name,
            total_wells_spawned
        )
    )
else
    vise.log("gravity_sandbox: ready (Y Spawn Well | I Zero-G | P Bullet-Time | ; Restore)")
end

vise.on_tick(function(dt: number)
    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.25)

    if well_cooldown_s > 0.0 then
        well_cooldown_s = math.max(0.0, well_cooldown_s - step_dt)
    end

    if pending_save then
        pending_save = false
        save_config()
    end

    if vise.input.just_pressed("Y") then
        pending_spawn_well = true
    end
    if vise.input.just_pressed("I") then
        pending_toggle_zero_g = true
    end
    if vise.input.just_pressed("P") then
        pending_toggle_bullet_time = true
    end
    if vise.input.just_pressed("SEMICOLON") then
        pending_restore = true
    end

    if pending_restore then
        pending_restore = false
        pending_spawn_well = false
        pending_toggle_zero_g = false
        pending_toggle_bullet_time = false
        restore_all("user reset")
        return
    end

    if not vise.native.available() then
        pending_spawn_well = false
        pending_toggle_zero_g = false
        pending_toggle_bullet_time = false
        return
    end

    -- Clean up stale time/gravity overrides on fresh reload.
    if override_dirty and not zero_gravity and not bullet_time and #tracked_wells == 0 then
        restore_all("startup clean")
        return
    end

    -- Age out expired tracked gravity wells.
    for i = #tracked_wells, 1, -1 do
        local w = tracked_wells[i]
        w.remaining_s -= step_dt
        local alive = w.remaining_s > 0.0
        if alive and w.id >= 0 then
            local ok_ex, exists = pcall(vise.native.call, "PED::_DOES_GRAVITY_WELL_EXIST", "i32,i32->b", 0, w.id)
            if ok_ex and exists == false then
                alive = false
            end
        end
        if not alive then
            table.remove(tracked_wells, i)
        end
    end

    -- Slow-Mo Bullet Time toggle (P or UI button)
    if pending_toggle_bullet_time then
        pending_toggle_bullet_time = false
        bullet_time = not bullet_time
        current_time_scale = if bullet_time then clamp(bullet_time_scale, 0.05, 1.0) else 1.0
        pcall(vise.native.call, "MISC::SET_TIME_SCALE", "f32->", current_time_scale)
        override_dirty = bullet_time or zero_gravity or (#tracked_wells > 0)
        vise.storage.set("override_dirty", override_dirty)
        status_text = if bullet_time
            then string.format("Bullet Time %.2fx", current_time_scale)
            else "Bullet Time OFF (1.00x)"
        emit_state("bullet_time", status_text)
        vise.log("gravity_sandbox: " .. status_text)
    end

    local ped = get_player_ped()
    if not ped then
        pending_spawn_well = false
        pending_toggle_zero_g = false
        return
    end

    local veh = get_current_vehicle(ped)

    -- Spawn Camera-Aimed Gravity Well (Y or UI button)
    if pending_spawn_well and well_cooldown_s <= 0.0 then
        pending_spawn_well = false
        spawn_gravity_well(ped)
    else
        pending_spawn_well = false
    end

    -- Zero-Gravity toggle (I or UI button)
    if pending_toggle_zero_g then
        pending_toggle_zero_g = false
        zero_gravity = not zero_gravity
        if not zero_gravity then
            restore_ped_gravity(zero_grav_ped)
            restore_vehicle_gravity(zero_grav_veh)
            pcall(vise.native.call, "ENTITY::SET_ENTITY_HAS_GRAVITY", "h,b->", ped, true)
            if veh ~= nil then
                pcall(vise.native.call, "VEHICLE::SET_VEHICLE_GRAVITY", "h,b->", veh, true)
            end
            zero_grav_ped = nil
            zero_grav_veh = nil
            status_text = "Zero-Gravity OFF"
        else
            status_text = "Zero-Gravity ON"
        end
        override_dirty = bullet_time or zero_gravity or (#tracked_wells > 0)
        vise.storage.set("override_dirty", override_dirty)
        emit_state("zero_gravity", status_text)
        vise.log("gravity_sandbox: " .. status_text)
    end

    if zero_gravity then
        if zero_grav_ped ~= nil and zero_grav_ped ~= ped then
            restore_ped_gravity(zero_grav_ped)
        end
        pcall(vise.native.call, "ENTITY::SET_ENTITY_HAS_GRAVITY", "h,b->", ped, false)
        zero_grav_ped = ped

        if zero_grav_veh ~= nil and zero_grav_veh ~= veh then
            restore_vehicle_gravity(zero_grav_veh)
            zero_grav_veh = nil
        end
        if veh ~= nil then
            pcall(vise.native.call, "VEHICLE::SET_VEHICLE_GRAVITY", "h,b->", veh, false)
            zero_grav_veh = veh
        elseif vise.input.is_down("SPACE") then
            -- Gentle zero-G upward thruster float on foot while holding SPACE.
            local ok_v, vx, vy, vz = pcall(vise.native.call, "ENTITY::GET_ENTITY_SPEED_VECTOR", "h,b->v3", ped, false)
            if ok_v then
                local next_vz = clamp(vz + 12.0 * step_dt, 2.5, 8.5)
                pcall(vise.native.call, "ENTITY::SET_ENTITY_VELOCITY", "h,v3->", ped, vx, vy, next_vz)
            end
        end
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.22, 0.08, 0.30, 0.96)
    vise.ui.push_color("border", 0.84, 0.34, 0.98, 0.92)
    vise.ui.push_color("button", 0.32, 0.14, 0.44, 0.92)
    vise.ui.push_color("button_hover", 0.78, 0.28, 0.94, 0.96)

    vise.ui.window("Physics & Gravity Sandbox", function()
        vise.ui.text(
            string.format(
                "Preset: %s | Wells: %d active (%d total)",
                PRESETS[preset_index].name,
                #tracked_wells,
                total_wells_spawned
            )
        )
        vise.ui.text(
            string.format(
                "Zero-G: %s | Time: %.2fx | %s",
                if zero_gravity then "ON" else "OFF",
                current_time_scale,
                status_text
            )
        )
        vise.ui.separator()

        if vise.ui.button("Spawn Gravity Well (Y)") then
            pending_spawn_well = true
        end
        vise.ui.same_line()
        if vise.ui.button(if zero_gravity then "Zero-G: ON (I)" else "Zero-G: OFF (I)") then
            pending_toggle_zero_g = true
        end

        if vise.ui.button(if bullet_time then "Bullet-Time: ON (P)" else "Bullet-Time: OFF (P)") then
            pending_toggle_bullet_time = true
        end
        vise.ui.same_line()
        if vise.ui.button("Restore All (;)") then
            pending_restore = true
        end

        if vise.ui.button("Cycle Well Preset") then
            apply_preset(preset_index + 1)
        end

        vise.ui.separator()
        local next_dist, ch_dist = vise.ui.slider_float("Aim Distance (m)", well_distance, 5.0, 45.0)
        if ch_dist then
            well_distance = next_dist
            pending_save = true
        end

        local next_rad, ch_rad = vise.ui.slider_float("Vortex Radius (m)", well_radius, 8.0, 75.0)
        if ch_rad then
            well_radius = next_rad
            pending_save = true
        end

        local next_str, ch_str = vise.ui.slider_float("Pull Strength", well_strength, 15.0, 160.0)
        if ch_str then
            well_strength = next_str
            pending_save = true
        end

        local next_dur, ch_dur = vise.ui.slider_float("Duration (s)", well_duration, 1.5, 15.0)
        if ch_dur then
            well_duration = next_dur
            pending_save = true
        end

        local next_bt, ch_bt = vise.ui.slider_float("Bullet-Time Scale", bullet_time_scale, 0.15, 0.85)
        if ch_bt then
            bullet_time_scale = next_bt
            pending_save = true
        end

        local next_av, ch_av = vise.ui.checkbox("Affect Vehicles", affect_vehicles)
        if ch_av then
            affect_vehicles = next_av
            pending_save = true
        end

        local next_hud, ch_hud = vise.ui.checkbox("Show Gravity HUD", show_hud)
        if ch_hud then
            show_hud = next_hud
            pending_save = true
        end
    end, {
        x = 780,
        y = 420,
        w = 355,
        auto_resize = true,
        bg = { 0.08, 0.04, 0.12, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local x, y, w, h = 24, 200, 316, 68
    vise.ui.draw_rect(x, y, w, h, 0.08, 0.04, 0.13, 0.86, 8.0)
    local active_any = zero_gravity or bullet_time or (#tracked_wells > 0)
    local ar = if active_any then 0.88 else 0.56
    local ag = if active_any then 0.36 else 0.44
    local ab = if active_any then 1.00 else 0.68
    vise.ui.draw_rect(x, y, w, 4, ar, ag, ab, 0.96, 2.0)

    vise.ui.draw_text(
        x + 12,
        y + 10,
        string.format(
            "GRAVITY SANDBOX  |  %s  |  %.2fx",
            if zero_gravity then "ZERO-G" else "1G",
            current_time_scale
        ),
        ar,
        if active_any then 0.62 else 0.58,
        ab,
        1.0
    )
    vise.ui.draw_text(
        x + 12,
        y + 30,
        string.format("Wells: %d active (%d total) | Aim %.0fm", #tracked_wells, total_wells_spawned, well_distance),
        0.92,
        0.88,
        0.98,
        0.96
    )
    vise.ui.draw_text(x + 12, y + 48, "Y Well | I Zero-G | P Bullet-Time | ; Restore", 0.74, 0.68, 0.84, 0.92)
end)
