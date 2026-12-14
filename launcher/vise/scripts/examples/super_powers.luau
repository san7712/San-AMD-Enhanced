-- VISE Showcase Mod: Super Powers
-- Super Jump, Low-Gravity Glide, Velocity Dash, Explosive Punch, and Super Sprint.
-- Demonstrates vise.input (friendly key names + rising-edge detection),
-- vise.storage (persistent JSON settings & lifetime stats), and
-- vise.events (cross-script telemetry broadcast to session_logger_hud.luau).
--
-- Controls:
--   F2        : Master toggle Super Powers ON / OFF
--   SPACE     : Super Jump (tap while on foot) / Low-Gravity Glide (hold in air)
--   NUMPAD5   : Velocity Dash along gameplay camera direction
--   NUMPAD8   : Toggle Explosive Punch ON / OFF
--   NUMPAD6   : Cycle preset (Balanced / Acrobat / Demolition)
--
-- Cross-script Event Bus contract:
--   Listens to "super_powers.set_preset" -> switches active preset
--   Listens to "vise.mods.restore_all"   -> disables powers and restores player invincibility, ragdoll, and move rate
--
-- GTA VI 1.0.2.1 note:
--   CAMERA::GET_GAMEPLAY_CAM_ROT(2) returns Euler angles in RADIANS.

local ROT_ORDER_ZYX = 2
local EXPLOSION_TYPE_FRAG = 0 -- 1.0.2.1 eExplosionTag: 0 = EXP_TAG_GRENADE (2 is EXP_TAG_MOLOTOV)

local PRESETS = {
    {
        name = "Balanced",
        jump_power = 16.5,
        dash_speed = 36.0,
        glide_sink_cap = -2.2,
        glide_forward = 11.0,
        sprint_mult = 1.45,
        explosive_punch = true,
    },
    {
        name = "Acrobat",
        jump_power = 24.0,
        dash_speed = 48.0,
        glide_sink_cap = -1.2,
        glide_forward = 16.5,
        sprint_mult = 1.85,
        explosive_punch = false,
    },
    {
        name = "Demolition",
        jump_power = 19.0,
        dash_speed = 42.0,
        glide_sink_cap = -2.6,
        glide_forward = 12.0,
        sprint_mult = 1.55,
        explosive_punch = true,
    },
}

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
        if v < lo then
            return lo
        end
        if v > hi then
            return hi
        end
        return v
    end
    return fallback
end

local enabled = load_bool("enabled", true)
local super_jump = load_bool("super_jump", true)
local low_grav_glide = load_bool("low_grav_glide", true)
local explosive_punch = load_bool("explosive_punch", true)
local god_protection = load_bool("god_protection", true)
local show_hud = load_bool("show_hud", true)

local preset_index = math.floor(load_number("preset_index", 1, 1, #PRESETS))
local jump_power = load_number("jump_power", PRESETS[preset_index].jump_power, 8.0, 35.0)
local dash_speed = load_number("dash_speed", PRESETS[preset_index].dash_speed, 15.0, 75.0)
local glide_sink_cap = load_number("glide_sink_cap", PRESETS[preset_index].glide_sink_cap, -6.0, -0.5)
local glide_forward = load_number("glide_forward", PRESETS[preset_index].glide_forward, 4.0, 28.0)
local sprint_mult = load_number("sprint_mult", PRESETS[preset_index].sprint_mult, 1.0, 2.5)

local total_jumps = math.floor(load_number("total_jumps", 0, 0, 10000000))
local total_dashes = math.floor(load_number("total_dashes", 0, 0, 10000000))
local total_blasts = math.floor(load_number("total_blasts", 0, 0, 10000000))

local jump_cooldown = 0.0
local dash_cooldown = 0.0
local blast_cooldown = 0.0
local is_gliding = false
local was_melee = false
local pending_dash = false
local pending_save = false
local pending_restore = false
local last_action = "Ready"

local function clamp(v: number, lo: number, hi: number): number
    if v < lo then
        return lo
    end
    if v > hi then
        return hi
    end
    return v
end

local function save_config()
    vise.storage.set("enabled", enabled)
    vise.storage.set("super_jump", super_jump)
    vise.storage.set("low_grav_glide", low_grav_glide)
    vise.storage.set("explosive_punch", explosive_punch)
    vise.storage.set("god_protection", god_protection)
    vise.storage.set("show_hud", show_hud)
    vise.storage.set("preset_index", preset_index)
    vise.storage.set("jump_power", jump_power)
    vise.storage.set("dash_speed", dash_speed)
    vise.storage.set("glide_sink_cap", glide_sink_cap)
    vise.storage.set("glide_forward", glide_forward)
    vise.storage.set("sprint_mult", sprint_mult)
    vise.storage.set("total_jumps", total_jumps)
    vise.storage.set("total_dashes", total_dashes)
    vise.storage.set("total_blasts", total_blasts)
end

local function emit_telemetry(kind: string, detail: string, x: number?, y: number?, z: number?)
    vise.events.emit("vise.telemetry.event", {
        source = "super_powers",
        kind = kind,
        detail = detail,
        x = x or 0.0,
        y = y or 0.0,
        z = z or 0.0,
    })
end

local function apply_preset(idx: number)
    local clamped = ((math.floor(idx) - 1) % #PRESETS) + 1
    preset_index = clamped
    local preset = PRESETS[preset_index]
    jump_power = preset.jump_power
    dash_speed = preset.dash_speed
    glide_sink_cap = preset.glide_sink_cap
    glide_forward = preset.glide_forward
    sprint_mult = preset.sprint_mult
    explosive_punch = preset.explosive_punch
    last_action = "Preset: " .. preset.name
    save_config()
    emit_telemetry("preset", preset.name)
    vise.log("super_powers: preset -> " .. preset.name)
end

-- Allow other scripts to switch presets over the event bus.
vise.events.on("super_powers.set_preset", function(payload: any)
    if type(payload) == "number" then
        apply_preset(payload)
    elseif type(payload) == "table" and type(payload.index) == "number" then
        apply_preset(payload.index)
    end
end)

vise.events.on("vise.mods.restore_all", function()
    pending_restore = true
end)

local function get_player_ped(): string?
    local ok, ped = pcall(vise.native.call, "PLAYER::PLAYER_PED_ID", "->h")
    if not ok or not vise.native.handle_valid(ped) then
        return nil
    end
    return ped
end

-- GTA VI 1.0.2.1 CAMERA::GET_GAMEPLAY_CAM_ROT returns Euler angles in RADIANS.
local function get_camera_forward(ped: string): (number, number, number)
    local ok_r, rx, _ry, rz = pcall(vise.native.call, "CAMERA::GET_GAMEPLAY_CAM_ROT", "i32->v3", ROT_ORDER_ZYX)
    if ok_r then
        local cos_x = math.cos(rx)
        local fx = -math.sin(rz) * cos_x
        local fy = math.cos(rz) * cos_x
        local fz = math.sin(rx)
        return fx, fy, fz
    end
    local ok_f, fx, fy, fz = pcall(vise.native.call, "ENTITY::GET_ENTITY_FORWARD_VECTOR", "h->v3", ped)
    if ok_f then
        return fx, fy, fz
    end
    return 0.0, 1.0, 0.0
end

local function get_ped_pos(ped: string): (number, number, number)
    local ok, x, y, z = pcall(vise.native.call, "ENTITY::GET_ENTITY_COORDS", "h,b->v3", ped, true)
    if ok then
        return x, y, z
    end
    return 0.0, 0.0, 0.0
end

local function perform_dash(ped: string)
    local fx, fy, fz = get_camera_forward(ped)
    local vz = clamp(fz * dash_speed + 2.5, -18.0, 26.0)
    pcall(vise.native.call, "PED::SET_PED_CAN_RAGDOLL", "h,b->", ped, false)
    local ok = pcall(
        vise.native.call,
        "ENTITY::SET_ENTITY_VELOCITY",
        "h,v3->",
        ped,
        fx * dash_speed,
        fy * dash_speed,
        vz
    )
    if ok then
        dash_cooldown = 0.75
        total_dashes += 1
        last_action = string.format("Dash %.0f m/s", dash_speed)
        vise.storage.set("total_dashes", total_dashes)
        local px, py, pz = get_ped_pos(ped)
        emit_telemetry("dash", last_action, px, py, pz)
    end
end

if not vise.native.available() then
    last_action = "Offline"
    vise.log(
        string.format(
            "super_powers: offline mode (preset=%s jumps=%d dashes=%d blasts=%d)",
            PRESETS[preset_index].name,
            total_jumps,
            total_dashes,
            total_blasts
        )
    )
else
    vise.log("super_powers: ready (F2 toggle, SPACE jump/glide, NUMPAD5 dash, NUMPAD8 blast punch)")
end

vise.on_tick(function(dt: number)
    local step_dt = clamp(if dt > 0.0 then dt else (1.0 / 60.0), 0.001, 0.1)

    if jump_cooldown > 0.0 then
        jump_cooldown = math.max(0.0, jump_cooldown - step_dt)
    end
    if dash_cooldown > 0.0 then
        dash_cooldown = math.max(0.0, dash_cooldown - step_dt)
    end
    if blast_cooldown > 0.0 then
        blast_cooldown = math.max(0.0, blast_cooldown - step_dt)
    end

    if pending_save then
        pending_save = false
        save_config()
    end

    if vise.input.just_pressed("F2") then
        enabled = not enabled
        last_action = if enabled then "Powers ON" else "Powers OFF"
        vise.storage.set("enabled", enabled)
        emit_telemetry("toggle", last_action)
        vise.log("super_powers: " .. last_action)
    end

    if vise.input.just_pressed("NUMPAD6") then
        apply_preset(preset_index + 1)
    end

    if vise.input.just_pressed("NUMPAD8") then
        explosive_punch = not explosive_punch
        last_action = if explosive_punch then "Blast Punch ON" else "Blast Punch OFF"
        vise.storage.set("explosive_punch", explosive_punch)
        emit_telemetry("toggle", last_action)
    end

    if not vise.native.available() then
        if pending_restore then
            pending_restore = false
            enabled = false
            is_gliding = false
            was_melee = false
            pending_dash = false
            last_action = "Restored"
            save_config()
            emit_telemetry("restore", last_action)
            vise.log("super_powers: restored normal player state (restore_all)")
        end
        is_gliding = false
        pending_dash = false
        return
    end

    local ped = get_player_ped()
    if pending_restore then
        pending_restore = false
        enabled = false
        is_gliding = false
        was_melee = false
        pending_dash = false
        if ped ~= nil then
            pcall(vise.native.call, "ENTITY::SET_ENTITY_INVINCIBLE", "h,b->", ped, false)
            pcall(vise.native.call, "PED::SET_PED_CAN_RAGDOLL", "h,b->", ped, true)
            pcall(vise.native.call, "PED::SET_PED_MOVE_RATE_OVERRIDE", "h,f32->", ped, 1.0)
        end
        last_action = "Restored"
        save_config()
        emit_telemetry("restore", last_action)
        vise.log("super_powers: restored normal player state (restore_all)")
        return
    end
    if not ped then
        is_gliding = false
        return
    end

    if not enabled then
        is_gliding = false
        pcall(vise.native.call, "PED::SET_PED_MOVE_RATE_OVERRIDE", "h,f32->", ped, 1.0)
        pcall(vise.native.call, "PED::SET_PED_CAN_RAGDOLL", "h,b->", ped, true)
        return
    end

    local ok_foot, on_foot = pcall(vise.native.call, "PED::IS_PED_ON_FOOT", "h->b", ped)
    if not ok_foot or not on_foot then
        is_gliding = false
        pending_dash = false
        return
    end

    if god_protection then
        pcall(vise.native.call, "ENTITY::SET_ENTITY_INVINCIBLE", "h,b->", ped, true)
    end
    pcall(vise.native.call, "PED::SET_PED_CAN_RAGDOLL", "h,b->", ped, false)
    pcall(vise.native.call, "PED::SET_PED_MOVE_RATE_OVERRIDE", "h,f32->", ped, sprint_mult)

    local ok_air, in_air = pcall(vise.native.call, "ENTITY::IS_ENTITY_IN_AIR", "h->b", ped)
    local airborne = ok_air and in_air == true

    -- Velocity Dash (NUMPAD5 or UI button)
    if (vise.input.just_pressed("NUMPAD5") or pending_dash) and dash_cooldown <= 0.0 then
        pending_dash = false
        perform_dash(ped)
    else
        pending_dash = false
    end

    -- Super Jump (SPACE press while grounded or initiating a jump)
    local ok_jmp, jumping = pcall(vise.native.call, "PED::IS_PED_JUMPING", "h->b", ped)
    if super_jump and jump_cooldown <= 0.0 and ((not airborne and vise.input.just_pressed("SPACE")) or (ok_jmp and jumping and vise.input.is_down("SPACE"))) then
        -- GTA VI 1.0.2.1 ENTITY::GET_ENTITY_VELOCITY requires boneIdx = -1 for root velocity (0 queries bone 0).
        local ok_v, vx, vy, vz = pcall(vise.native.call, "ENTITY::GET_ENTITY_VELOCITY", "h,i32->v3", ped, -1)
        local fx, fy, _fz = get_camera_forward(ped)
        local cur_vx = if ok_v then vx else 0.0
        local cur_vy = if ok_v then vy else 0.0
        local cur_vz = if ok_v then vz else 0.0
        local boost_x = cur_vx + fx * 4.5
        local boost_y = cur_vy + fy * 4.5
        local boost_z = math.max(cur_vz, jump_power)
        local ok_set = pcall(vise.native.call, "ENTITY::SET_ENTITY_VELOCITY", "h,v3->", ped, boost_x, boost_y, boost_z)
        if ok_set then
            jump_cooldown = 0.55
            total_jumps += 1
            last_action = string.format("Super Jump %.1f", jump_power)
            vise.storage.set("total_jumps", total_jumps)
            local px, py, pz = get_ped_pos(ped)
            emit_telemetry("super_jump", last_action, px, py, pz)
        end
    end

    -- Low-Gravity Glide (hold SPACE while falling/airborne)
    local ok_fall, falling = pcall(vise.native.call, "PED::IS_PED_FALLING", "h->b", ped)
    if low_grav_glide and (airborne or (ok_fall and falling)) and vise.input.is_down("SPACE") then
        local ok_v, vx, vy, vz = pcall(vise.native.call, "ENTITY::GET_ENTITY_VELOCITY", "h,i32->v3", ped, -1)
        if ok_v and vz < glide_sink_cap then
            local fx, fy, _fz = get_camera_forward(ped)
            local target_vx = vx * 0.85 + fx * glide_forward * 0.15
            local target_vy = vy * 0.85 + fy * glide_forward * 0.15
            pcall(vise.native.call, "ENTITY::SET_ENTITY_VELOCITY", "h,v3->", ped, target_vx, target_vy, glide_sink_cap)
            is_gliding = true
        else
            is_gliding = false
        end
    else
        is_gliding = false
    end

    -- Explosive Punch (melee impact burst 2.5m forward)
    if explosive_punch and blast_cooldown <= 0.0 then
        local ok_m, melee = pcall(vise.native.call, "PED::IS_PED_PERFORMING_MELEE_ACTION", "h->b", ped)
        local melee_now = ok_m and melee == true
        if melee_now and not was_melee then
            local px, py, pz = get_ped_pos(ped)
            local fx, fy, _fz = get_camera_forward(ped)
            local tx = px + fx * 2.6
            local ty = py + fy * 2.6
            local tz = pz + 0.4
            local ok_ex = pcall(
                vise.native.call,
                "FIRE::ADD_EXPLOSION",
                "v3,i32,f32,b,b,f32->",
                tx,
                ty,
                tz,
                EXPLOSION_TYPE_FRAG,
                0.85,
                true,
                false,
                0.25
            )
            if ok_ex then
                blast_cooldown = 0.65
                total_blasts += 1
                last_action = "Explosive Punch!"
                vise.storage.set("total_blasts", total_blasts)
                emit_telemetry("explosive_punch", last_action, tx, ty, tz)
            end
        end
        was_melee = melee_now
    else
        was_melee = false
    end
end)

vise.ui.on_menu(function()
    vise.ui.push_color("title_bg", 0.12, 0.22, 0.36, 0.96)
    vise.ui.push_color("border", 0.28, 0.86, 0.96, 0.90)
    vise.ui.push_color("button", 0.16, 0.34, 0.50, 0.92)
    vise.ui.push_color("button_hover", 0.24, 0.56, 0.78, 0.96)

    vise.ui.window("Super Powers", function()
        vise.ui.text(string.format("Preset: %s | Status: %s", PRESETS[preset_index].name, last_action))
        vise.ui.text(string.format("Stats: %d jumps | %d dashes | %d blasts", total_jumps, total_dashes, total_blasts))
        vise.ui.separator()

        local next_en, ch_en = vise.ui.checkbox("Master Enabled (F2)", enabled)
        if ch_en then
            enabled = next_en
            pending_save = true
        end

        local next_sj, ch_sj = vise.ui.checkbox("Super Jump (SPACE)", super_jump)
        if ch_sj then
            super_jump = next_sj
            pending_save = true
        end

        local next_gl, ch_gl = vise.ui.checkbox("Low-Grav Glide (Hold SPACE)", low_grav_glide)
        if ch_gl then
            low_grav_glide = next_gl
            pending_save = true
        end

        local next_ep, ch_ep = vise.ui.checkbox("Explosive Punch (NUMPAD8)", explosive_punch)
        if ch_ep then
            explosive_punch = next_ep
            pending_save = true
        end

        local next_gp, ch_gp = vise.ui.checkbox("Fall/Blast Protection", god_protection)
        if ch_gp then
            god_protection = next_gp
            pending_save = true
        end

        local next_hud, ch_hud = vise.ui.checkbox("Show Status Badge", show_hud)
        if ch_hud then
            show_hud = next_hud
            pending_save = true
        end

        vise.ui.separator()
        local next_jp, ch_jp = vise.ui.slider_float("Jump Impulse", jump_power, 8.0, 35.0)
        if ch_jp then
            jump_power = next_jp
            pending_save = true
        end

        local next_ds, ch_ds = vise.ui.slider_float("Dash Speed (m/s)", dash_speed, 15.0, 75.0)
        if ch_ds then
            dash_speed = next_ds
            pending_save = true
        end

        local next_sp, ch_sp = vise.ui.slider_float("Sprint Multiplier", sprint_mult, 1.0, 2.5)
        if ch_sp then
            sprint_mult = next_sp
            pending_save = true
        end

        vise.ui.separator()
        if vise.ui.button("Dash Now (NUMPAD5)") then
            pending_dash = true
        end
        vise.ui.same_line()
        if vise.ui.button("Cycle Preset (NUMPAD6)") then
            apply_preset(preset_index + 1)
        end
    end, {
        x = 32,
        y = 320,
        w = 320,
        auto_resize = true,
        bg = { 0.06, 0.09, 0.14, 0.90 },
    })

    vise.ui.pop_color(4)
end)

vise.ui.on_hud(function()
    if not show_hud then
        return
    end
    local x, y, w, h = 24, 154, 240, 56
    vise.ui.draw_rect(x, y, w, h, 0.05, 0.08, 0.13, 0.84, 8.0)
    local accent_r = if enabled then 0.24 else 0.55
    local accent_g = if enabled then 0.88 else 0.55
    local accent_b = if enabled then 0.96 else 0.62
    vise.ui.draw_line(x + 8, y + 4, x + w - 8, y + 4, accent_r, accent_g, accent_b, 0.95, 2.5)

    local badge = if not enabled then "POWERS OFF" elseif is_gliding then "GLIDING" else ("POWERS: " .. PRESETS[preset_index].name)
    vise.ui.draw_text(x + 12, y + 12, badge, accent_r, accent_g, accent_b, 1.0)
    vise.ui.draw_text(
        x + 12,
        y + 32,
        string.format("J:%d D:%d B:%d | %s", total_jumps, total_dashes, total_blasts, last_action),
        0.86,
        0.92,
        0.98,
        0.95
    )
end)
