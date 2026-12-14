-- VISE Starter Pack: Chaos Weapons
-- Cycle wild weapon effects on the fly with a live vise.ui.* mode indicator.
--
-- Controls:
--   F9        : Cycle Chaos Mode [Off -> Teleport Gun -> Explosion Gun -> Lightning Strike Gun]
--   PageUp    : Increase aim projection distance (+10 m)
--   PageDown  : Decrease aim projection distance (-10 m)
--
-- Note on WEAPON::GET_PED_LAST_WEAPON_IMPACT_COORD:
--   In GTA VI 1.0.2.1 (ABI 1.1), WEAPON::GET_PED_LAST_WEAPON_IMPACT_COORD takes a raw
--   Vec3* out-pointer ((Ped, Vec3*) -> bool). Because VISE's Luau sandbox intentionally
--   blocks raw memory pointers for safety, this script verifies that the native resolves
--   in the active profile and uses a safe camera-ray projection when PED::IS_PED_SHOOTING
--   triggers. For exact bullet-impact world coordinates via Vec3*, see examples/cpp-native-mod.

local VK_PAGEUP = 0x21
local VK_PAGEDOWN = 0x22
local VK_F9 = 0x78

local ROT_ORDER_ZYX = 2

local MODES = {
    { name = "OFF", r = 0.56, g = 0.62, b = 0.70, desc = "Normal weapon behavior" },
    { name = "TELEPORT GUN", r = 0.22, g = 0.88, b = 0.98, desc = "Warp player along aim ray" },
    { name = "EXPLOSION GUN", r = 1.00, g = 0.42, b = 0.18, desc = "Detonate at aim point" },
    { name = "LIGHTNING GUN", r = 0.74, g = 0.46, b = 1.00, desc = "Call lightning strike on shot" },
}

local mode_index = 1 -- 1 = Off
local aim_range_m = 35.0
local explosion_type = 0 -- 1.0.2.1 eExplosionTag: 0 = EXP_TAG_GRENADE (2 is EXP_TAG_MOLOTOV; valid 0..67)
local explosion_scale = 1.0
local fire_cooldown_sec = 0.22
local show_hud = true
local lightning_spark_blast = false

local cooldown_remaining = 0.0
local was_shooting = false
local shots_triggered = 0
local last_hit_x, last_hit_y, last_hit_z = 0.0, 0.0, 0.0
local has_impact_native = false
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

local function cycle_mode()
    mode_index = (mode_index % #MODES) + 1
    vise.log("chaos_guns: mode -> " .. MODES[mode_index].name)
end

local function get_player_ped(): string?
    local ok, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok or not vise.native.handle_valid(ped) then
        return nil
    end
    return ped
end

local function compute_aim_point(ped: string): (boolean, number, number, number)
    local ok_c, cx, cy, cz = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_COORD", "->v3")
    -- GTA VI 1.0.2.1 CAMERA::GET_GAMEPLAY_CAM_ROT returns Euler angles in RADIANS.
    local ok_r, rx, _ry, rz = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_ROT", "i32->v3", ROT_ORDER_ZYX)
    if ok_c and ok_r then
        local pitch = rx
        local yaw = rz
        local cos_p = math.cos(pitch)
        local fx = -math.sin(yaw) * cos_p
        local fy = math.cos(yaw) * cos_p
        local fz = math.sin(pitch)
        return true, cx + fx * aim_range_m, cy + fy * aim_range_m, cz + fz * aim_range_m
    end

    -- Fallback to entity forward vector if gameplay camera query fails.
    local ok_p, px, py, pz = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
    local ok_f, fx, fy, fz = pcall(vise.native.call, "ENTITY::GET_ENTITY_FORWARD_VECTOR", "h->v3", ped)
    if ok_p and ok_f then
        return true, px + fx * aim_range_m, py + fy * aim_range_m, pz + 1.0 + fz * aim_range_m
    end
    return false, 0.0, 0.0, 0.0
end

local function trigger_chaos_effect(ped: string, tx: number, ty: number, tz: number)
    last_hit_x, last_hit_y, last_hit_z = tx, ty, tz
    shots_triggered += 1

    if mode_index == 2 then
        -- Teleport Gun
        local target = ped
        local ok_v, veh = pcall(vise.native.call, "PED::GET_VEHICLE_PED_IS_USING", "h,b->h", ped, false)
        if ok_v and vise.native.handle_valid(veh) then
            target = veh
        end
        pcall(vise.native.call, "STREAMING::REQUEST_COLLISION_AT_COORD", "v3->", tx, ty, tz)
        local ok_tp, err = pcall(
            vise.native.call,
            "ENTITY::SET_ENTITY_COORDS_NO_OFFSET",
            "h,v3,b,b,b,f32->",
            target,
            tx,
            ty,
            tz + 1.0,
            false,
            false,
            false,
            0.0
        )
        if not ok_tp then
            vise.log("chaos_guns: teleport failed (" .. tostring(err) .. ")")
        end
    elseif mode_index == 3 then
        -- Explosion Gun
        local ok_ex, err = pcall(
            vise.native.call,
            "FIRE::ADD_EXPLOSION",
            "v3,i32,f32,b,b,f32->",
            tx,
            ty,
            tz,
            explosion_type,
            explosion_scale,
            true,
            false,
            0.35
        )
        if not ok_ex then
            vise.log("chaos_guns: explosion failed (" .. tostring(err) .. ")")
        end
    elseif mode_index == 4 then
        -- Lightning Strike Gun
        local ok_ls, err = pcall(
            vise.native.call,
            "MISC::_FORCE_LIGHTNING_STRIKE_AT_COORDS",
            "v3->",
            tx,
            ty,
            tz
        )
        pcall(vise.native.call, "MISC::FORCE_LIGHTNING_FLASH", "->")
        if lightning_spark_blast then
            pcall(
                vise.native.call,
                "FIRE::ADD_EXPLOSION",
                "v3,i32,f32,b,b,f32->",
                tx,
                ty,
                tz,
                explosion_type,
                0.65,
                true,
                false,
                0.25
            )
        end
        if not ok_ls then
            vise.log("chaos_guns: lightning strike failed (" .. tostring(err) .. ")")
        end
    end
end

if not vise.native.available() then
    vise.log("chaos_guns: loaded in offline mode (natives unavailable)")
else
    -- Verify the catalog entry resolves on the active GTA VI 1.0.2.1 profile.
    local impact_hash = vise.native.resolve("WEAPON::GET_PED_LAST_WEAPON_IMPACT_COORD")
    has_impact_native = impact_hash ~= nil
    vise.log(
        "chaos_guns: ready (F9 to cycle modes | impact_native="
            .. (if has_impact_native then "resolved" else "missing")
            .. ")"
    )
end

vise.on_tick(function(dt: number)
    if not vise.native.available() then
        return
    end

    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.25)
    if cooldown_remaining > 0.0 then
        cooldown_remaining = math.max(0.0, cooldown_remaining - step_dt)
    end

    if key_pressed(VK_F9) then
        cycle_mode()
    end
    if key_pressed(VK_PAGEUP) then
        aim_range_m = clamp(aim_range_m + 10.0, 10.0, 150.0)
        vise.log(string.format("chaos_guns: range -> %.0fm", aim_range_m))
    end
    if key_pressed(VK_PAGEDOWN) then
        aim_range_m = clamp(aim_range_m - 10.0, 10.0, 150.0)
        vise.log(string.format("chaos_guns: range -> %.0fm", aim_range_m))
    end

    if mode_index == 1 then
        was_shooting = false
        return
    end

    local ped = get_player_ped()
    if not ped then
        was_shooting = false
        return
    end

    local ok_s, shooting = pcall(vise.native.call, "PED::IS_PED_SHOOTING", "h->b", ped)
    if not ok_s then
        was_shooting = false
        return
    end

    local trigger = shooting and (not was_shooting or cooldown_remaining <= 0.0)
    was_shooting = shooting

    if trigger and cooldown_remaining <= 0.0 then
        local ok_pt, tx, ty, tz = compute_aim_point(ped)
        if ok_pt then
            cooldown_remaining = fire_cooldown_sec
            trigger_chaos_effect(ped, tx, ty, tz)
        end
    end
end)

vise.ui.on_menu(function()
    local mode = MODES[mode_index]
    vise.ui.push_color("title_bg", 0.28, 0.10, 0.16, 0.96)
    vise.ui.push_color("border", mode.r, mode.g, mode.b, 0.88)
    vise.ui.push_color("button", 0.32, 0.14, 0.22, 0.92)
    vise.ui.push_color("button_hover", mode.r, mode.g, mode.b, 0.92)

    vise.ui.window("Chaos Weapons", function()
        vise.ui.text("Active Mode: " .. mode.name)
        vise.ui.text(mode.desc)
        vise.ui.text(string.format("Triggered: %d | Last: (%.1f, %.1f, %.1f)", shots_triggered, last_hit_x, last_hit_y, last_hit_z))
        vise.ui.separator()

        if vise.ui.button("Off") then
            mode_index = 1
        end
        vise.ui.same_line()
        if vise.ui.button("Teleport") then
            mode_index = 2
        end
        vise.ui.same_line()
        if vise.ui.button("Explosion") then
            mode_index = 3
        end
        vise.ui.same_line()
        if vise.ui.button("Lightning") then
            mode_index = 4
        end

        aim_range_m = vise.ui.slider_float("Aim Range (m)", aim_range_m, 10.0, 150.0)
        fire_cooldown_sec = vise.ui.slider_float("Cooldown (s)", fire_cooldown_sec, 0.08, 1.00)
        explosion_type = vise.ui.slider_int("Explosion Type", explosion_type, 0, 67)
        explosion_scale = vise.ui.slider_float("Blast Scale", explosion_scale, 0.25, 3.00)
        lightning_spark_blast = vise.ui.checkbox("Lightning Impact Blast", lightning_spark_blast)
        show_hud = vise.ui.checkbox("Show Mode Indicator HUD", show_hud)
    end, {
        x = 432,
        y = 52,
        w = 356,
        h = 285,
        bg = { 0.11, 0.05, 0.09, 0.92 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end

    local mode = MODES[mode_index]
    local x = 24
    local y = 212
    local w = 260
    local h = 56

    vise.ui.draw_rect(x, y, w, h, 0.07, 0.05, 0.10, 0.84, 8.0)
    vise.ui.draw_rect(x, y, 5, h, mode.r, mode.g, mode.b, 0.96, 2.0)
    vise.ui.draw_text(x + 15, y + 8, "CHAOS GUN  |  " .. mode.name, mode.r, mode.g, mode.b, 1.0)
    vise.ui.draw_text(
        x + 15,
        y + 30,
        string.format("F9 Cycle | Range %.0fm | Hits %d", aim_range_m, shots_triggered),
        0.88,
        0.92,
        0.96,
        0.95
    )
end)
